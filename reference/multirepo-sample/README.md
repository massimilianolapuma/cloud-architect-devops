# Multi-repo sample: one product repository, one component cut out, and the umbrella

A documented skeleton for the chapter `02-delivery/repo-strategy`. **Each folder under `repos/` stands
for one repository. They are not real separate repositories**: they are folders of this one. All names
and commit ids are invented, and the components hold no code.

The proposed default is one repository per product, with no cut. The sample shows one cut on
purpose, because only a cut makes the umbrella necessary.

| Folder | Stands for |
|---|---|
| `repos/shop/` | The product repository: two components, one product library, owners, the affected-component gate |
| `repos/shop-notify/` | A component cut out because its readers differ; its README says what the cut costs |
| `repos/lib-contracts/` | A library that more than one product uses |
| `repos/shop-umbrella/` | The manifest of versions, one file per build, and a workspace file |
| `repos/shop-environments/` | The desired state, one folder per environment |
| `repos/platform/`, `repos/infrastructure/`, `repos/tenants/` | A README only |

## Run the check

    task multirepo:check

It needs Git with `git subtree`, Node and `yq` (versions in `RESULTS.md`; others were not tried). No
container, no cluster, no Podman machine, no network. `bash reference/multirepo-sample/check.sh --ci`
leaves out M6 and M7, because `git subtree` was not checked on the CI runner. That form is
`task multirepo:check:ci`, part of `task verify` and of the CI workflow.

| Id | What it checks |
|---|---|
| M1 | A build in the manifest names every component once, with its repository, an exact version and a full commit id; no two components use different versions of one internal library |
| M2 | No repository refers to a path outside itself or has a `.gitmodules`; a library of another repository is used by exact version |
| M3 | Every file of a component folder of `shop` has an owner; the last matching line of `CODEOWNERS` decides |
| M4 | The gate selects the changed components and those that use a changed library; documentation selects none and passes; an error in the detection fails the gate |
| M5 | Every environment is a folder; no single version for an environment where tenants run the application; no tenant file in `tenants` |
| M6 | `git subtree split` takes a component out with its commits, under new commit ids |
| M7 | A plain clone leaves the folder of a submodule empty |

`checks.mjs` reads the skeleton. `checks.test.mjs` plants faults in throwaway copies, each kind with a
control that must pass. `history.test.mjs` runs M6 and M7 on throwaway Git repositories.

## What to copy

`repos/shop/ci/` (Node only, no packages) with `components.json`: `repos/shop/README.md` shows how to
call the gate. The rest shows a layout; `checks.mjs` is written for this sample.

## Limits

- Dependencies are read from `package.json` only. .NET and Python projects need a reader of their own:
  a component folder without `package.json` makes the detection fail.
- M1 reads the dependency files in the folders as they are now, not at the commit that the manifest
  names, and does not check that the commit exists. It does not require the components of `shop` to
  share one version and one commit.
- M2 sees `..` paths written in a file, not absolute paths or paths that a program computes.
- M3 accepts only `*`, `/path/to/file` and `/path/to/folder/` as patterns, and cannot see whether an
  owner exists.
- M5 finds a version by the name of its key (`version`, `tag`, `image` and similar).
- The gate trusts the list it is given: a list cut short selects too little.
- The gate runs one and the same command in every affected component. A product in several languages
  needs a script that picks the job for the folder it runs in, or a job per component.
- The jobs run one after the other, on one build machine: a change that selects every component takes
  the sum of all jobs.
- A Markdown file never selects a component, also inside a component. A component that ships Markdown
  as content needs a narrower rule (`isDocumentation` in `repos/shop/ci/affected.mjs`).
