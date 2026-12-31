# shop-umbrella

**Why it is a repository of its own**: the components of one release of `shop` come from two
repositories, so no single commit names the set. Without the cut of `shop-notify` this repository
would not exist.

| Path | Holds |
|---|---|
| `builds/<build>.yaml` | What one build contains: component, repository, exact version, full commit id. One file per build, never overwritten: a patch build keeps the number of its release (`1.4`) and gets a file of its own |
| `shop.code-workspace` | A convenience for developers: opens the clones together. It records no version |

The release automation writes `builds/` by pull request. The folder `clones/` is ignored by Git;
clone `shop` and `shop-notify` into it to use the workspace file.

The commit ids in this sample are invented.
