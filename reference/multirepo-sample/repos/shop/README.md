# shop

The product repository: all components of the product, the libraries that only this product uses,
and one version number. **Why it is a repository of its own**: it is the default, one repository per
product.

| Path | Holds |
|---|---|
| `components/<name>/` | A deployable component |
| `libs/<name>/` | A library of this product, referenced by folder, with no version of its own |
| `components.json` | The components of the product. `notify` lives in the repository `shop-notify` |
| `.github/CODEOWNERS` | Who approves a change, by path |
| `ci/affected.mjs`, `ci/gate.mjs` | The one required check: it finds the affected components and runs their job |

## The gate

Start it on every pull request, with no path filter:

    git -c core.quotePath=off diff --name-only --no-renames origin/main...HEAD > changed.txt
    node ci/gate.mjs changed.txt -- npm test

Run the two lines so that a failure of the first stops the job (`set -e`). The clone needs the
history back to the common ancestor with `main`.

- A change in a component selects that component; a change in a library selects every component that
  uses it, also through another library.
- Documentation (`*.md`, `docs/`) selects nothing, and the gate reports success. A component that
  ships Markdown as content needs a narrower rule.
- Any other file, such as the root `package.json`, selects every component.
- The gate fails when a job fails (exit 1) and when the detection itself fails (exit 2): an empty
  list counts as a failed detection.
