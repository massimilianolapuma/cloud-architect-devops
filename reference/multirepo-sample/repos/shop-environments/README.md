# shop-environments

**Why it is a repository of its own**: the desired state of the environments is kept apart from the
application code. It has other writers, and a write here reaches the clusters.

| Path | Holds |
|---|---|
| `applications.yaml` | The applications, and for each one whether tenants run it |
| `environments/<env>/` | One folder per environment, all on one branch. A promotion is a copy between folders, not a merge |
| `environments/<env>/environment.yaml` | Whether tenants run in this environment |
| `environments/<env>/<application>.yaml` | The configuration of the application there |

An environment where tenants run has **no version** for an application that tenants run: each
tenant's release file states it. A version stands here only where no tenant file governs it: in
`dev`, which has no tenants, or for `mail-relay`, which all tenants share.

Where the release files of the tenants live is not decided here: `02-delivery/packaging-gitops`
decides it.
