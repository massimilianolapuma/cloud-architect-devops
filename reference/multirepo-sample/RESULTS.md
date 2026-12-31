# Multi-repo sample results

Only facts seen in a run are recorded here.

## Run of 2026-12-23

### Environment

macOS 27.3 arm64, Node v26.15.1, git 2.54.0 (Apple Git-157), yq v4.55.1. No container, cluster or
Podman machine, no network.

### `task multirepo:check`

09:12:39 to 09:12:47, exit 0: 68 tests, 68 passed, 0 skipped. `check.sh --ci` (M1 to M5) ended with
`multirepo:check OK`: 66 tests, 66 passed. No throwaway folder was left behind.

| Id | Accepted | Refused |
|---|---|---|
| M1 | The skeleton; one new version of the internal library in every component; two versions of a public package | Six inexact versions (`^2.3.1`, `~2.3.1`, `2.3`, `2.x`, `latest`, `>=2.3.1`); a component missing, listed twice or unknown; an unknown or wrong repository; a branch name as commit; a file name or a release that does not match the build; no build; an unreadable manifest; two versions of `@example/contracts`, also through a product library |
| M2 | A `../` path inside the repository | `../` and `..\` paths into another repository; a library of another repository by folder or by range; a `.gitmodules`; a symbolic link out |
| M3 | A new component folder with an owner; an ownerless line that a later one overrides | A folder without an owner; a later line that removes the owner of a folder or of one file; a malformed line |
| M4 | One component; all users of a library, also through another library; nothing for documentation, exit 0; everything for a file of no component | A failed job or one that cannot start, exit 1; a failed detection, exit 2: empty or absent list, path outside the repository, unreadable components file, component without folder, folder not listed, dependency on an unknown folder |
| M5 | A file that names one tenant's release; a list with one release per tenant; a version for an application shared by all | One version for `prod`, also as a nested image tag or with a pattern as tenant; an environment that is a file or does not say if tenants run there; an undeclared application; an unread kind of file; a tenant file |

M6: of five commits, `git subtree split` kept the three that touched the component. The content was the
same, no commit id was kept, and the original repository was unchanged.
M7: after a plain clone the submodule's folder was empty; `git submodule update --init` filled it.

### The gate with a real `git diff`

In a throwaway repository made from `repos/shop`, with the `git diff` of its README and a `node`
command as the job, on a local `main`: a change to `components/orders/è.txt` ran the job of `orders`
only, exit 0. With an unknown base, `git diff` ended with 128 and left an empty list, and the gate ended
with 2.

### How it was built

1. Without `checks.mjs` the task failed: `Cannot find module`. With the skeleton, a stub that found no
   problem and no gate, 49 of 59 tests failed. One test passed for a wrong reason (a job that cannot
   start) and was made stricter.
2. M6 and M7 passed at their first run: they observe Git, not code of this piece.
3. With the implementation, all tests passed.

### The check, broken on purpose

41 faults were put into copies of the scripts, one at a time, and the tests of M1 to M5 were run on
each. 39 were caught at once. Two passed unnoticed: `..\` paths no longer read, and absolute paths
accepted in the list of changes. One test was corrected and one added, and both faults were then
caught.

## Not exercised live

- Every forge and CI service: path filters, required checks, enforcement of `CODEOWNERS`, included
  reviewers, merge queue, audit logs. M4 tests the selection as data, not GitHub, Azure Pipelines or
  Cloud Build.
- The script on Linux or in a CI runner, and other versions of Git, Node or yq.
- Every package registry, `npm install` and `npm test` on the skeleton, and the build graph tools
  (`dotnet-affected`, Nx, Turborepo, Pants).
- `git filter-repo` (not installed), and a move between forges.
- Reading dependency files at the commits that a manifest names, across real repositories.
- The workspace file in an editor.
