# shop-notify

A component of the product `shop` in a repository of its own.

**Why it is a repository of its own**: condition K1, the readers differ. In this invented case it
holds the interface of a messaging supplier, under an agreement that lets only a few named people
read it.

**What the cut costs**:

- A library shared with `shop` can no longer be referenced by folder: it is published as a package
  (`lib-contracts`) and each side pins an exact version.
- The commit of `shop` no longer names all that a release contains, so `shop-umbrella` exists.
- A change that touches both sides is several pull requests in order: the compatible change first,
  the consumers next, the removal last.
- Owners, protected branches and pipelines are set up and kept aligned twice.

If the condition ends, the component goes back into `shop`.
